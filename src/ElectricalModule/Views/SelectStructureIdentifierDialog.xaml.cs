using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「结构标识符选择器」View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 徽章/列表/筛选均在 SelectStructureIdentifierDialogViewModel（prism:ViewModelLocator 自动装配）。
/// 枚举 IdentifierPickerType 已拆至 ViewModels/IdentifierPickerType.cs。
/// </summary>
public partial class SelectStructureIdentifierDialog : UserControl
{
    public SelectStructureIdentifierDialog()
    {
        InitializeComponent();
    }
}
