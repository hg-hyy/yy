using System.Windows;
using System.Windows.Controls;

namespace TestStudio.Views;

/// <summary>
/// Agent 向用户提问的对话框（user-questions 通道）。
/// 逻辑全在 <c>AskUserDialogViewModel</c>（IDialogAware），本文件只是 InitializeComponent。
///
/// ★★ 必须是 <see cref="UserControl"/>，不能是 <see cref="Window"/>：
/// Prism 的 IDialogService.ShowDialog 会动态创建一个 DialogWindow，再把注册视图
/// 放进它的 Content。视图本身若是 Window，就成了「把 Window 加进另一个 Visual 的子节点」，
/// 运行时直接抛 InvalidOperationException("Window 必须是树的根目录…")。
/// 窗口外观改由 prism:Dialog.WindowStyle 声明（见 XAML）。
/// </summary>
public partial class AskUserDialog : UserControl
{
    public AskUserDialog()
    {
        InitializeComponent();
    }
}
