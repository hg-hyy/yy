using System.Globalization;
using System.Windows.Data;
using MindModule.Models;
using MindModule.ViewModels;

namespace MindModule.Converters;

/// <summary>把 <see cref="MindLayoutType"/> 转成中文名称，用于下拉框显示。</summary>
public class MindLayoutNameConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is MindLayoutType t ? MindWorkbenchViewModel.LayoutName(t) : value?.ToString() ?? "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>把 <see cref="MindNodeShape"/> 转成中文名称。</summary>
public class MindShapeNameConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is MindNodeShape s ? ShapeName(s) : value?.ToString() ?? "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;

    public static string ShapeName(MindNodeShape shape) => shape switch
    {
        MindNodeShape.RoundedRectangle => "圆角矩形",
        MindNodeShape.Rectangle => "矩形",
        MindNodeShape.Ellipse => "椭圆",
        MindNodeShape.Diamond => "菱形",
        MindNodeShape.Parallelogram => "平行四边形",
        MindNodeShape.Capsule => "胶囊",
        MindNodeShape.Underline => "下划线",
        _ => shape.ToString(),
    };
}
