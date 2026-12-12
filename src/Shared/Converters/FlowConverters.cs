using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Core.Enums;
using Core.Models;

namespace Shared.Converters;

// ── 节点状态 → 边框颜色 
public class NodeStatusToColorConverter : IValueConverter
{
    public object Convert(object v, Type t, object p, CultureInfo c)
    {
        var color = v is NodeStatus status ? StatusToColor(status) : "#334155";
        return (Color)ColorConverter.ConvertFromString(color);
    }
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotImplementedException();

    public static string StatusToColor(NodeStatus s) => s switch
    {
        NodeStatus.Running => "#6366F1",
        NodeStatus.Success => "#22C55E",
        NodeStatus.Failed => "#EF4444",
        NodeStatus.Skipped => "#64748B",
        NodeStatus.Waiting => "#F59E0B",
        _ => "#1E293B"
    };
}

// ── 节点状态 → 发光颜色 
public class NodeStatusToGlowConverter : IValueConverter
{
    public object Convert(object v, Type t, object p, CultureInfo c)
    {
        if (v is bool active && active)
            return (Color)ColorConverter.ConvertFromString("#6366F1");
        return Colors.Transparent;
    }
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotImplementedException();
}


// ── 非零数字 → Visibility ────────────────────────────
public class NonZeroToVisConverter : IValueConverter
{
    public object Convert(object v, Type t, object p, CultureInfo c)
        => v is long l && l > 0 ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotImplementedException();
}

// ── NodeType → 输入端口可见性（Start 无输入端口） ───────
public class NodeTypeToInputVisConverter : IValueConverter
{
    public object Convert(object v, Type t, object p, CultureInfo c)
        => v is NodeType nt && nt != NodeType.Start ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotImplementedException();
}



// ── ConnectorType → 端口颜色 ─────────────────────────
public class PortTypeToColorConverter : IValueConverter
{
    public object Convert(object v, Type t, object p, CultureInfo c)
    {
        var hex = v is ConnectorType pt ? pt switch
        {
            ConnectorType.TrueOutput => "#22C55E",
            ConnectorType.FalseOutput => "#EF4444",
            ConnectorType.ParallelOutput => "#06B6D4",
            _ => "#6366F1"
        } : "#6366F1";
        return (Color)ColorConverter.ConvertFromString(hex);
    }
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotImplementedException();
}



// ── 两点中点 X/Y（用于连线标签定位） ────────────────────
public class MidpointConverter : IValueConverter
{
    public object Convert(object v, Type t, object p, CultureInfo c)
    {
        if (v is double a && p is double b) return (a + b) / 2;
        return 0.0;
    }
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotImplementedException();
}

// ── 字符串相等性（RadioButton 绑定用） ──────────────────
public class EqualityConverter : IValueConverter
{
    public object Convert(object v, Type t, object p, CultureInfo c)
        => v?.ToString() == p?.ToString();
    public object ConvertBack(object v, Type t, object p, CultureInfo c)
        => v is bool b && b ? p : Binding.DoNothing;
}





public class MidpointMultiConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2) return 0.0;

        // 尝试获取两个坐标值
        if (double.TryParse(values[0]?.ToString(), out double start) &&
            double.TryParse(values[1]?.ToString(), out double end))
        {
            // 如果有参数传递偏移量（可选），例如让文字稍微偏离中心
            double offset = 0;
            if (parameter != null) double.TryParse(parameter.ToString(), out offset);

            return (start + end) / 2 + offset;
        }
        return 0.0;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}


public class BoolToConnectionColorConverter : IValueConverter
{
    public object Convert(object v, Type t, object p, CultureInfo c)
    {
        return v is bool active && active
            ? (Color)ColorConverter.ConvertFromString("#6366F1")
            : (Color)ColorConverter.ConvertFromString("#1E3A5F");
    }
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotImplementedException();
}


public class CoordinateOffsetConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is double val)
        {
            // 减去 10000 偏移量
            double displayVal = val - 10000;
            return displayVal.ToString("F0"); // 返回无小数点的字符串
        }
        return "0";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (double.TryParse(value?.ToString(), out double val))
            return val + 10000;
        return 10000;
    }
}


public class RulerViewportConverter : IMultiValueConverter
{
    /// <summary>
    /// values[0]: CanvasOffset (X 或 Y)
    /// values[1]: CanvasScale (缩放倍数)
    /// values[2]: GridSpacing (逻辑网格间距，如 40)
    /// values[3]: Orientation (字符串 "Horizontal" 或 "Vertical")
    /// </summary>
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 4) return new Rect(0, 0, 10, 10);

        // 1. 提取参数
        double offset = System.Convert.ToDouble(values[0]);
        double scale = System.Convert.ToDouble(values[1]);
        double spacing = System.Convert.ToDouble(values[2]);
        string orientation = values[3] as string;

        // 2. 计算当前缩放下的物理间距 (逻辑间距 * 缩放)
        double visualSpacing = spacing * scale;

        // 3. 计算起始偏移 (取模运算)
        // 这样当画布平移时，标尺的第一个刻度会从正确的位置开始绘制
        double startPos = offset % visualSpacing;

        // 4. 返回对应的视口矩形 (Rect)
        if (orientation == "Horizontal")
        {
            // 横向标尺：宽度为网格物理宽度，高度固定为标尺栏高度(20)
            // X 轴随 Offset 移动
            return new Rect(startPos, 0, visualSpacing, 20);
        }
        else
        {
            // 纵向标尺：高度为网格物理高度，宽度固定为标尺栏宽度(20)
            // Y 轴随 Offset 移动
            return new Rect(0, startPos, 20, visualSpacing);
        }
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}


public class GridViewportConverter : IMultiValueConverter
{
    /// <summary>
    /// values[0]: GridSpacing (逻辑网格间距，例如 40.0)
    /// </summary>
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values == null || values.Length == 0 || values[0] == DependencyProperty.UnsetValue)
            return new Rect(0, 0, 40, 40); // 默认回退值

        double spacing = System.Convert.ToDouble(values[0]);

        // 返回一个从 (0,0) 开始，宽和高都等于 spacing 的矩形
        // 这个矩形定义了背景网格一个单元格的大小
        return new Rect(0, 0, spacing, spacing);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}


public class PointConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length >= 2 && values[0] is double x && values[1] is double y)
        {
            return new Point(x, y);
        }
        // 如果只传了一个值（比如 GridSpacing），可以根据参数判断返回
        if (values.Length == 1 && values[0] is double val)
        {
            string param = parameter as string;
            if (param == "BottomRight") return new Point(val, val);
            if (param == "TopRight") return new Point(val, 0);
            if (param == "BottomLeft") return new Point(0, val);
        }
        return new Point(0, 0);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}


public class HalfValueConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is double d ? d / 2.0 : 0.0;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}


public class CanvasCoordConverter : IValueConverter
{
    public static readonly CanvasCoordConverter Instance = new();
    private const double Origin = 10000.0;

    public object Convert(object value, Type targetType,
                          object parameter, CultureInfo culture)
    {
        if (value is double d) return (int)Math.Round(d - Origin);
        return value;
    }

    public object ConvertBack(object value, Type targetType,
                              object parameter, CultureInfo culture)
    {
        return value switch
        {
            double d => d + Origin,
            int i => (double)i + Origin,
            string s when double.TryParse(s, out var p) => p + Origin,
            _ => value
        };
    }
}