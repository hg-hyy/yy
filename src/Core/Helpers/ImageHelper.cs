using SkiaSharp;

namespace Core.Helpers;

/// <summary>
/// 发模型前的图片预处理（2026-12-06，从 AgentService 内嵌的 WPF 版本迁出）。
///
/// <para><b>为什么换 SkiaSharp</b>：原实现用 <c>BitmapImage</c>/<c>TransformedBitmap</c>/<c>JpegBitmapEncoder</c>，
/// 全是 Windows 专属；Agent 要编 <c>net10.0</c> 就不能引用它们。SkiaSharp 是跨平台的，
/// 且产品里本来就有（LiveCharts 依赖它）。</para>
///
/// <para><b>语义保持不变</b>：最长边缩到 <c>maxSide</c>（默认 1568，等于模型常见上限），
/// 只缩不放；输出 JPEG（质量 85）。缩放在 CPU 上一次性完成，文件句柄读完即释放。</para>
/// </summary>
public static class ImageHelper
{
    /// <summary>读图片、按最长边缩放、编码为 JPEG 字节。</summary>
    /// <param name="path">本地图片路径。</param>
    /// <param name="maxSide">最长边上限（像素）；小于等于 0 表示不缩放。</param>
    /// <param name="quality">JPEG 质量 1..100。</param>
    public static byte[] LoadForModel(string path, int maxSide = 1568, int quality = 85)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using var stream = File.OpenRead(path);
        using var original = SKBitmap.Decode(stream)
            ?? throw new InvalidOperationException($"无法解码图片：{path}");

        var longest = Math.Max(original.Width, original.Height);
        var scale = maxSide > 0 && longest > maxSide ? (double)maxSide / longest : 1.0;

        SKBitmap? resized = null;
        try
        {
            var source = original;
            if (scale < 1.0)
            {
                var info = new SKImageInfo(
                    Math.Max(1, (int)Math.Round(original.Width * scale)),
                    Math.Max(1, (int)Math.Round(original.Height * scale)),
                    original.ColorType,
                    original.AlphaType);
                resized = original.Resize(info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None))
                    ?? throw new InvalidOperationException($"图片缩放失败：{path}");
                source = resized;
            }

            using var image = SKImage.FromBitmap(source);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 1, 100))
                ?? throw new InvalidOperationException($"图片编码失败：{path}");
            return data.ToArray();
        }
        finally
        {
            resized?.Dispose();
        }
    }
}
