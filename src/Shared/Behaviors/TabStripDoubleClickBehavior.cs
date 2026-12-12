using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace Shared.Behaviors;

/// <summary>
/// 标签栏双击命令：只有双击在标签条的空白区域时才触发（例如“新建临时文件”），
/// 双击已有标签不会再误触发。
/// </summary>
public static class TabStripDoubleClickBehavior
{
    public static readonly DependencyProperty CommandProperty =
        DependencyProperty.RegisterAttached(
            "Command",
            typeof(ICommand),
            typeof(TabStripDoubleClickBehavior),
            new PropertyMetadata(null, OnCommandChanged));

    public static void SetCommand(DependencyObject element, ICommand? value)
        => element.SetValue(CommandProperty, value);

    public static ICommand? GetCommand(DependencyObject element)
        => (ICommand?)element.GetValue(CommandProperty);

    private static void OnCommandChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox listBox) return;

        listBox.PreviewMouseDoubleClick -= OnPreviewMouseDoubleClick;
        if (e.NewValue is ICommand)
            listBox.PreviewMouseDoubleClick += OnPreviewMouseDoubleClick;
    }

    private static void OnPreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var listBox = (ListBox)sender;

        // 双击落在某个标签上时交给标签自己处理（选中 / 关闭按钮等）
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) != null) return;

        var command = GetCommand(listBox);
        if (command?.CanExecute(null) == true)
            command.Execute(null);

        e.Handled = true;
    }

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null && d is not T)
        {
            d = d switch
            {
                Visual or Visual3D => VisualTreeHelper.GetParent(d),
                ContentElement content => ContentOperations.GetParent(content)
                                          ?? (content as FrameworkContentElement)?.Parent,
                _ => null
            };
        }
        return d as T;
    }
}
