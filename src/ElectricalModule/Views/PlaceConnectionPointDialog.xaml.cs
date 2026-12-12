using System.Windows.Controls;

namespace ElectricalModule.Views;

/// <summary>
/// 「放置连接定义点」对话框 View —— 纯 MVVM 标杆形态：零交互逻辑，
/// 方案下拉/嵌套配置中心均在 PlaceConnectionPointDialogViewModel（prism:ViewModelLocator 自动装配）。
/// </summary>
public partial class PlaceConnectionPointDialog : UserControl
{
    public PlaceConnectionPointDialog()
    {
        InitializeComponent();
    }
}
