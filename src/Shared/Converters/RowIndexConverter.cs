using System;
using System.Globalization;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class RowIndexConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is DataGridRow row)
        {
            // 从行容器中获取所属的 DataGrid 控件
            var dataGrid = ItemsControl.ItemsControlFromItemContainer(row) as DataGrid;

            if (dataGrid != null)
            {
                // 获取当前数据项在 DataGrid 视图项中的索引
                int index = dataGrid.Items.IndexOf(row.Item);

                // 如果索引有效（>-1），返回从 1 开始的序号
                if (index > -1)
                {
                    return index + 1;
                }
            }
        }
        return string.Empty; // 默认返回空，避免显示 0
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}



public class GroupNameConverter : IValueConverter
{
    /// <summary>
    /// 定义一个映射字典，Key 为模糊匹配的关键字，Value 为显示的名称
    /// </summary>
    public Dictionary<string, string> NameMap { get; set; } = new Dictionary<string, string>();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        // 1. 处理空值
        string id = value?.ToString();
        if (string.IsNullOrWhiteSpace(id))
            return "未分组";

        string translatedName = null;

        // 2. 模糊匹配逻辑
        // 遍历 NameMap，检查输入的 id 是否包含了字典中的某个 Key (不区分大小写)
        var match = NameMap.OrderByDescending(kv => kv.Key.Length) // 优先匹配更长的关键字（防止误判）
                           .FirstOrDefault(kv => id.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0);

        if (match.Key != null)
        {
            translatedName = match.Value;
        }
        else
        {
            // 如果字典没匹配到，使用原始 ID
            translatedName = id;
        }

        // 3. 处理参数传递 (Prefix)
        if (parameter is string prefix && !string.IsNullOrEmpty(prefix))
        {
            // 如果传入了参数，则格式化为 "前缀: 结果" 或 "前缀结果"
            // 这里采用拼接方式，你可以根据习惯加空格或冒号
            return $"{prefix}{translatedName}";
        }

        return translatedName;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}



public class GroupIndexConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        // values[0] 是当前的 CollectionViewGroup (组对象)
        // values[1] 是 DataGrid 控件本身
        if (values.Length < 2 || !(values[0] is CollectionViewGroup group) || !(values[1] is DataGrid dataGrid))
            return "";

        // 获取 DataGrid 当前视图中的所有组
        var groups = dataGrid.Items.Groups;
        if (groups == null) return "";

        // 查找当前组在集合中的索引 (从 1 开始)
        int index = groups.IndexOf(group) + 1;

        return index > 0 ? index.ToString() : "";
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}


public class GroupIdToBrushConverter : IValueConverter
{
    public object Convert(
        object value,
        Type targetType,
        object parameter,
        CultureInfo culture)
    {
        return value?.ToString() switch
        {
            "A" => Brushes.DeepSkyBlue,
            "B" => Brushes.LimeGreen,
            "C" => Brushes.Orange,
            "D" => Brushes.HotPink,
            _ => Brushes.Gray
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}


public class SelectedGroupBorderBrushConverter : IMultiValueConverter
{
    public object Convert(
        object[] values,
        Type targetType,
        object parameter,
        CultureInfo culture)
    {
        var groupId = values[0]?.ToString();
        var selected = values[1]?.ToString();

        if (groupId == selected)
            return Brushes.Gold;

        return Brushes.DimGray;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}