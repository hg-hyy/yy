using System.Globalization;
using MindModule.Models;

namespace MindModule.Layout;

/// <summary>
/// 把节点形状转换为 SVG Path 数据（供 XAML 的 Path.Data 与 SVG 导出复用）。
/// 对应 simple-mind-map 的主题形状集合。
/// </summary>
public static class MindShapes
{
    public static string Path(MindNodeShape shape, double w, double h, double radius)
    {
        w = Math.Max(1, w);
        h = Math.Max(1, h);
        double r = Math.Clamp(radius, 0, Math.Min(w, h) / 2);
        const string f = "0.###";

        string N(double v) => v.ToString(f, CultureInfo.InvariantCulture);

        switch (shape)
        {
            case MindNodeShape.Rectangle:
                return $"M 0,0 L {N(w)},0 L {N(w)},{N(h)} L 0,{N(h)} Z";

            case MindNodeShape.Ellipse:
                double rx = w / 2, ry = h / 2;
                return $"M 0,{N(ry)} A {N(rx)},{N(ry)} 0 1 0 {N(w)},{N(ry)} " +
                       $"A {N(rx)},{N(ry)} 0 1 0 0,{N(ry)} Z";

            case MindNodeShape.Diamond:
                return $"M {N(w / 2)},0 L {N(w)},{N(h / 2)} L {N(w / 2)},{N(h)} L 0,{N(h / 2)} Z";

            case MindNodeShape.Parallelogram:
                double skew = Math.Min(18, h / 2);
                return $"M {N(skew)},0 L {N(w)},0 L {N(w - skew)},{N(h)} L 0,{N(h)} Z";

            case MindNodeShape.Capsule:
                double cr = h / 2;
                return $"M {N(cr)},0 L {N(w - cr)},0 A {N(cr)},{N(cr)} 0 0 1 {N(w - cr)},{N(h)} " +
                       $"L {N(cr)},{N(h)} A {N(cr)},{N(cr)} 0 0 1 {N(cr)},0 Z";

            case MindNodeShape.Underline:
                return $"M 0,{N(h)} L {N(w)},{N(h)}";

            default: // RoundedRectangle
                if (r <= 0.1) return $"M 0,0 L {N(w)},0 L {N(w)},{N(h)} L 0,{N(h)} Z";
                return $"M {N(r)},0 L {N(w - r)},0 Q {N(w)},0 {N(w)},{N(r)} " +
                       $"L {N(w)},{N(h - r)} Q {N(w)},{N(h)} {N(w - r)},{N(h)} " +
                       $"L {N(r)},{N(h)} Q 0,{N(h)} 0,{N(h - r)} " +
                       $"L 0,{N(r)} Q 0,0 {N(r)},0 Z";
        }
    }
}
