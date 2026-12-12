using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Shared.Converters;

public class CategoryToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string category = value?.ToString() ?? "";

        // 根据类别名称返回对应的 VSCode 风格颜色
        return category switch
        {
            "需求文档" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#007ACC")), // 经典蓝
            "设计文档" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4EC9B0")), // 青绿色
            "测试方案" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#DCDCAA")), // 浅黄色
            "测试方案模板" or "测试用例模板" or "测试报告模板"
                       => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#C586C0")), // 逻辑紫
            "测试用例结果" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#6A9955")), // 执行绿
            "接口定义" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#CE9178")), // 橙红色
                                                                                               // 在 Converter 中增加
            "目标语言" => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F1E05A")), // 黄色 (类似 JS/Python 的色调)
            _ => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#858585"))  // 默认灰色
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}