using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MindModule.Layout;
using MindModule.Models;

namespace MindModule.Services;

/// <summary>
/// 脑图导出：PNG 位图 与 SVG 矢量图（参考 simple-mind-map / drawnix 的导出能力）。
/// 直接依据布局几何绘制，不依赖界面的缩放/平移状态。
/// </summary>
public static class MindExportService
{
    private const double Pad = 40;

    public static void ExportPng(MindDocument doc, IList<MindNode> nodes,
        IList<MindEdge> edges, string path, double scale = 2.0)
    {
        var bounds = MindLayoutEngine.Bounds(nodes);
        double w = Math.Max(1, (bounds.Width + Pad * 2) * scale);
        double h = Math.Max(1, (bounds.Height + Pad * 2) * scale);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(scale, scale));
            dc.DrawRectangle(Brushes.White, null,
                new Rect(0, 0, bounds.Width + Pad * 2, bounds.Height + Pad * 2));
            dc.PushTransform(new TranslateTransform(Pad - bounds.X, Pad - bounds.Y));

            foreach (var edge in edges) DrawEdge(dc, edge);
            foreach (var node in nodes) DrawNode(dc, node);

            dc.Pop();
            dc.Pop();
        }

        var rtb = new RenderTargetBitmap((int)w, (int)h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        rtb.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));

        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    public static void ExportSvg(MindDocument doc, IList<MindNode> nodes,
        IList<MindEdge> edges, string path)
    {
        var bounds = MindLayoutEngine.Bounds(nodes);
        double w = bounds.Width + Pad * 2;
        double h = bounds.Height + Pad * 2;
        double ox = Pad - bounds.X;
        double oy = Pad - bounds.Y;

        var sb = new StringBuilder();
        sb.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{w:F0}\" height=\"{h:F0}\" viewBox=\"0 0 {w:F0} {h:F0}\">");
        sb.AppendLine($"  <rect width=\"{w:F0}\" height=\"{h:F0}\" fill=\"#FFFFFF\"/>");
        sb.AppendLine($"  <g transform=\"translate({ox:F1},{oy:F1})\">");

        foreach (var edge in edges)
        {
            var color = string.IsNullOrWhiteSpace(edge.Color) ? "#94A3B8" : edge.Color;
            sb.AppendLine($"    <path d=\"{Escape(edge.PathData)}\" fill=\"none\" stroke=\"{color}\" stroke-width=\"2\"/>");
        }

        foreach (var node in nodes) AppendSvgNode(sb, node);

        sb.AppendLine("  </g>");
        sb.AppendLine("</svg>");

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void AppendSvgNode(StringBuilder sb, MindNode node)
    {
        var rect = new Rect(node.X, node.Y, node.W, node.H);
        string fill = FillOf(node);
        string border = string.IsNullOrWhiteSpace(node.Style.BorderColor) ? "#6366F1" : node.Style.BorderColor;
        string text = TextColorOf(node);

        sb.AppendLine($"    <rect x=\"{rect.X:F1}\" y=\"{rect.Y:F1}\" width=\"{rect.Width:F1}\" height=\"{rect.Height:F1}\" " +
                      $"rx=\"{node.Style.CornerRadius:F0}\" fill=\"{fill}\" stroke=\"{border}\" stroke-width=\"{node.Style.BorderThickness:F1}\"/>");

        sb.AppendLine($"    <text x=\"{rect.X + rect.Width / 2:F1}\" y=\"{rect.Y + rect.Height / 2:F1}\" " +
                      $"fill=\"{text}\" font-family=\"{Escape(node.Style.FontFamily)}\" font-size=\"{node.Style.FontSize:F1}\" " +
                      $"font-weight=\"{(node.Style.IsBold ? "bold" : "normal")}\" " +
                      $"text-anchor=\"middle\" dominant-baseline=\"central\">{Escape(node.DisplayText)}</text>");
    }

    // ══════════════════════════════════════════════════════
    // 位图绘制
    // ══════════════════════════════════════════════════════

    private static void DrawEdge(DrawingContext dc, MindEdge edge)
    {
        if (string.IsNullOrWhiteSpace(edge.PathData)) return;
        try
        {
            var geometry = Geometry.Parse(edge.PathData);
            var brush = ToBrush(edge.Color, "#94A3B8");
            var pen = new Pen(brush, edge.Thickness <= 0 ? 2 : edge.Thickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
            };
            dc.DrawGeometry(null, pen, geometry);
        }
        catch
        {
            // 忽略单条连线解析失败
        }
    }

    private static void DrawNode(DrawingContext dc, MindNode node)
    {
        var rect = new Rect(node.X, node.Y, node.W, node.H);
        var fill = ToBrush(FillOf(node), "#FFFFFF");
        var border = ToBrush(node.Style.BorderColor, "#6366F1");
        var pen = node.Style.BorderThickness <= 0 ? null : new Pen(border, node.Style.BorderThickness);

        dc.DrawGeometry(fill, pen, ShapeGeometry(node.Style.Shape, rect, node.Style.CornerRadius));

        var typeface = new Typeface(
            new FontFamily(string.IsNullOrWhiteSpace(node.Style.FontFamily) ? "Microsoft YaHei" : node.Style.FontFamily),
            node.Style.IsItalic ? FontStyles.Italic : FontStyles.Normal,
            node.Style.IsBold ? FontWeights.Bold : FontWeights.Normal,
            FontStretches.Normal);

        string text = node.DisplayText ?? "";
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, node.Style.FontSize, ToBrush(TextColorOf(node), "#1E293B"), 96.0)
        {
            MaxTextWidth = Math.Max(10, rect.Width - 12),
            MaxTextHeight = Math.Max(10, rect.Height),
            Trimming = TextTrimming.CharacterEllipsis,
        };

        dc.DrawText(ft, new Point(rect.X + (rect.Width - ft.Width) / 2, rect.Y + (rect.Height - ft.Height) / 2));
    }

    // ══════════════════════════════════════════════════════
    // 共用几何 / 颜色工具
    // ══════════════════════════════════════════════════════

    public static Geometry ShapeGeometry(MindNodeShape shape, Rect r, double radius)
    {
        switch (shape)
        {
            case MindNodeShape.Rectangle:
                return new RectangleGeometry(r);
            case MindNodeShape.Ellipse:
                return new EllipseGeometry(r);
            case MindNodeShape.Capsule:
                return new RectangleGeometry(r, r.Height / 2, r.Height / 2);
            case MindNodeShape.Diamond:
                var p = new PathFigure { StartPoint = new Point(r.X + r.Width / 2, r.Y), IsClosed = true };
                p.Segments.Add(new LineSegment(new Point(r.Right, r.Y + r.Height / 2), true));
                p.Segments.Add(new LineSegment(new Point(r.X + r.Width / 2, r.Bottom), true));
                p.Segments.Add(new LineSegment(new Point(r.X, r.Y + r.Height / 2), true));
                return new PathGeometry(new[] { p });
            case MindNodeShape.Parallelogram:
                double skew = Math.Min(18, r.Height / 2);
                var pf = new PathFigure { StartPoint = new Point(r.X + skew, r.Y), IsClosed = true };
                pf.Segments.Add(new LineSegment(new Point(r.Right, r.Y), true));
                pf.Segments.Add(new LineSegment(new Point(r.Right - skew, r.Bottom), true));
                pf.Segments.Add(new LineSegment(new Point(r.X, r.Bottom), true));
                return new PathGeometry(new[] { pf });
            case MindNodeShape.Underline:
                var ul = new PathFigure { StartPoint = new Point(r.X, r.Bottom), IsClosed = false };
                ul.Segments.Add(new LineSegment(new Point(r.Right, r.Bottom), true));
                return new PathGeometry(new[] { ul });
            default:
                return new RectangleGeometry(r, radius <= 0 ? 8 : radius, radius <= 0 ? 8 : radius);
        }
    }

    public static string ShapeTag(MindNodeShape shape) => shape switch
    {
        MindNodeShape.Ellipse => "ellipse",
        _ => "rect",
    };

    private static string FillOf(MindNode node)
    {
        if (node.Style.Shape == MindNodeShape.Underline) return "Transparent";
        return string.IsNullOrWhiteSpace(node.Style.Fill) ? "#FFFFFF" : node.Style.Fill;
    }

    /// <summary>
    /// 导出底色是白色：无底色节点（如下划线形状）用深色文字；
    /// 用户显式设过字体色时以用户设置为准。
    /// </summary>
    private static string TextColorOf(MindNode node)
        => string.IsNullOrWhiteSpace(node.Style.TextColorOverride)
            ? MindColors.Contrast(FillOf(node), MindColors.TextOnTransparentWhite)
            : node.Style.TextColorOverride;

    private static Brush ToBrush(string? color, string fallback)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(color)) return new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallback));
            if (color.Equals("Transparent", StringComparison.OrdinalIgnoreCase)) return Brushes.Transparent;
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        }
        catch
        {
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallback));
        }
    }

    private static string Escape(string s) => s
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
