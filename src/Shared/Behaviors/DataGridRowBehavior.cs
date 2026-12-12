using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Shared.Behaviors;

public static class DataGridRowBehavior
{
    // --- 附加属性：双击命令 ---
    public static readonly DependencyProperty DoubleClickCommandProperty =
        DependencyProperty.RegisterAttached("DoubleClickCommand", typeof(ICommand), typeof(DataGridRowBehavior),
            new PropertyMetadata(null, OnDoubleClickCommandChanged));

    public static void SetDoubleClickCommand(DependencyObject element, ICommand value) => element.SetValue(DoubleClickCommandProperty, value);
    public static ICommand GetDoubleClickCommand(DependencyObject element) => (ICommand)element.GetValue(DoubleClickCommandProperty);

    // --- 附加属性：命令参数 ---
    public static readonly DependencyProperty DoubleClickCommandParameterProperty =
        DependencyProperty.RegisterAttached("DoubleClickCommandParameter", typeof(object), typeof(DataGridRowBehavior),
            new PropertyMetadata(null));

    public static void SetDoubleClickCommandParameter(DependencyObject element, object value) => element.SetValue(DoubleClickCommandParameterProperty, value);
    public static object GetDoubleClickCommandParameter(DependencyObject element) => element.GetValue(DoubleClickCommandParameterProperty);

    // --- 事件挂载逻辑 ---
    private static void OnDoubleClickCommandChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DataGridRow row)
        {
            // 先移除旧事件防止重复挂载
            row.PreviewMouseDoubleClick -= OnRowDoubleClick;
            if (e.NewValue != null)
            {
                row.PreviewMouseDoubleClick += OnRowDoubleClick;
            }
        }
    }

    private static void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var row = sender as DataGridRow;
        if (row == null) return;

        var command = GetDoubleClickCommand(row);
        var parameter = GetDoubleClickCommandParameter(row);

        if (command != null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
            // 标记事件已处理，防止冒泡到 DataGrid 容器
            e.Handled = true;
        }
    }
}