using System.ComponentModel;
using System.Reflection;

namespace Shared.Extensions;

public static class EnumExtensions
{
    /// <summary>
    /// 获取枚举上的 Description 特性内容
    /// </summary>
    public static string GetDescription(this Enum value)
    {
        if (value == null) return string.Empty;

        FieldInfo? field = value.GetType().GetField(value.ToString());

        if (field == null) return value.ToString();

        // 获取 DescriptionAttribute
        var attribute = field.GetCustomAttribute<DescriptionAttribute>();

        // 如果找到了特性则返回描述，否则返回枚举的名称
        return attribute?.Description ?? value.ToString();
    }
}
