namespace ElectricalModule.Views;

/// <summary>
/// 结构标识符选择器类型（IEC 81346）。
/// 从 SelectStructureIdentifierDialog.xaml.cs 拆出为独立文件，供 View/ViewModel 共用。
/// </summary>
public enum IdentifierPickerType
{
    HigherLevel, // 高层代号 = (黄色 ≡)
    Location,    // 位置代号 + (蓝色 +)
    DocType      // 文档类型 & (橙色 &)
}
